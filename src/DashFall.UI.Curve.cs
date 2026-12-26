// DashFall.UI.Curve.cs - the CURVE tab inside CompetitiveAdjustments' F4 panel.
//
// Bridges to the Curved Stick mod via CurvedStickBridge (reflection, no hard dependency) and
// displays a live BladeSchematicElement with sliders styled through DashFallTheme.
//
// There is no window or hotkey of its own for this: the tab is reached through F4 like the
// others, or by typing /curveui in chat, which opens the F4 panel straight on this tab.

using System;
using HarmonyLib;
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

        // Shown on a row the installed Curved Stick is too old to back.
        private const string CURVE_NEEDS_NEWER_MOD = "NEEDS A NEWER CURVED STICK";

        // Set by the /curveui chat command and served on the next Update, not opened from inside
        // the chat's own send call: the chat is still focused and closing at that point, and a
        // panel opened under it would take its cursor snapshot from the chat's state.
        private static bool _curveTabOpenRequested;

        /// <summary>Asks for the F4 panel to be opened on the CURVE tab. False where there is no
        /// runner to open it (a dedicated server), so the caller can leave the message alone.</summary>
        internal static bool RequestOpenCurveTab()
        {
            if (_instance == null) return false;
            _curveTabOpenRequested = true;
            return true;
        }

        // Polled from Update next to the F4 handler.
        private void TickCurveTabRequest()
        {
            if (!_curveTabOpenRequested) return;
            _curveTabOpenRequested = false;

            // Same two owners of the screen that F4 yields to: a rebind that is listening, and
            // the out-of-date warning.
            if (_isCapturing || _versionBackdrop != null) return;

            if (IsDashFallPanelOpen)
            {
                if (_activeTab != ActiveTab.Curve) SwitchToTab(ActiveTab.Curve);
                return;
            }

            if (_ui == null) TryWireButtonIfNeeded();
            _activeTab = ActiveTab.Curve;
            OpenDashFallPanel();
            // The strip only repaints itself on a tab click, and the panel may have been built
            // on another tab in an earlier session.
            UpdateTabStyles();
            ConfigManager.Dbg("/curveui - opening the config panel on the CURVE tab");
        }

        /// <summary>
        /// Whether the blade length may be changed from this tab: the server's
        /// CompAdjust.CurvedStickBladeLengthEnabled, which reaches a client with the feature
        /// flags. Off by default and off wherever nothing says otherwise (no server, a server
        /// without this mod, an older one), so the section fails closed.
        /// </summary>
        private static bool CurveBladeLengthAllowed()
        {
            try
            {
                var nm = Unity.Netcode.NetworkManager.Singleton;
                if (nm != null && nm.IsServer)
                {
                    var compAdjust = DashFallMod.ConfigManager.CompAdjustEffective;
                    return compAdjust != null && compAdjust.CurvedStickBladeLengthEnabled;
                }

                var features = PoncePuck.Keybinds.ServerBridge.ReceivedFeatures;
                return PoncePuck.Keybinds.ServerBridge.HasReceivedFeatures
                    && features != null && features.CurvedStickBladeLengthEnabled;
            }
            catch { return false; }
        }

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
                    DashFallTheme.TextMuted));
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

            // While the server keeps the blade length off, the edit copy follows the live value,
            // so the schematic draws the blade the player actually has and SAVE & APPLY cannot
            // send a length that was dragged in before the switch arrived.
            bool bladeLengthAllowed = CurveBladeLengthAllowed();
            if (!bladeLengthAllowed)
                _curveEdit.BladeLength = CurvedStickBridge.ReadCurrent().BladeLength;

            // Not "Reset to defaults": the footer under this tab has a button with exactly that
            // label, and that one wipes every keybind.
            var resetBtn = MakeButton(_curveResetArmed ? "Confirm reset" : "Reset curve", OnCurveResetDefaults);
            DashFallTheme.SetArmedLook(resetBtn, _curveResetArmed);
            _actionsSection.Add(MakeTabButtonRow(
                MakeButton("Save & apply", OnCurveSaveApply, DashFallTheme.ButtonVariant.Primary),
                resetBtn));

            // Live schematic (not filtered out by SEARCH so the player sees the blade while searching a slider).
            var schematicCard = DashFallTheme.AddSection(_actionsSection, "Blade schematic",
                "Live top-down preview and face loft. Drag the sliders below, then press SAVE & APPLY. "
                + "Typing /curveui in chat opens this tab.");

            // Role & handedness switcher strip above the drawing.
            var modeRow = new UITK.VisualElement();
            modeRow.style.flexDirection = UITK.FlexDirection.Row;
            modeRow.style.marginBottom = DashFallTheme.GAP;

            var skaterBtn = MakeButton("Skater", () =>
            {
                if (!_curveEditingGoalie) return;
                _curveEditingGoalie = false;
                _curveResetArmed = false;
                RefreshActionsUI();
            });
            skaterBtn.style.marginLeft = 0;
            DashFallTheme.SetChosen(skaterBtn, !_curveEditingGoalie);
            modeRow.Add(skaterBtn);

            var goalieBtn = MakeButton("Goalie", () =>
            {
                if (_curveEditingGoalie) return;
                _curveEditingGoalie = true;
                _curveResetArmed = false;
                RefreshActionsUI();
            });
            DashFallTheme.SetChosen(goalieBtn, _curveEditingGoalie);
            modeRow.Add(goalieBtn);

            modeRow.Add(DashFallTheme.MakeSpacer());

            var handBtn = MakeButton(_curvePreviewRightHanded ? "View: Right" : "View: Left", () =>
            {
                _curveHandednessOverridden = true;
                _curvePreviewRightHanded = !_curvePreviewRightHanded;
                RefreshActionsUI();
            });
            modeRow.Add(handBtn);
            schematicCard.Add(modeRow);

            _curveSchematic = new BladeSchematicElement();
            schematicCard.Add(_curveSchematic);

            // Two lines of room, always. The over-limit message is about twice as long as the
            // normal one and wraps at the panel's narrow end, and it appears while a slider is
            // being dragged: without the reserve every row below, the one under the cursor
            // included, dropped a line the moment the curve crossed the limit.
            _curveStatusLabel = MakeStatusLines();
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

                // Off unless the server says otherwise (CompAdjust.CurvedStickBladeLengthEnabled).
                // The whole section is greyed, header included, so it reads as one that is
                // switched off rather than as one broken row. The reason names the server only
                // when there is one to name.
                var lengthSec = AddCfgSection(_actionsSection, "Blade dimensions");
                string lengthOffReason = null;
                if (!CurvedStickBridge.SupportsBladeLength)
                {
                    // An installed Curved Stick from before the blade length existed: there is
                    // nothing for the slider to write to, whatever the server allows.
                    lengthOffReason = CURVE_NEEDS_NEWER_MOD;
                }
                else if (!bladeLengthAllowed)
                {
                    var nm = Unity.Netcode.NetworkManager.Singleton;
                    bool onModdedServer = (nm != null && nm.IsServer) || PoncePuck.Keybinds.ServerBridge.HasReceivedFeatures;
                    lengthOffReason = onModdedServer ? "DISABLED BY SERVER" : "ONLY ON A SERVER THAT ALLOWS IT";
                }
                if (lengthOffReason != null) lengthSec[0].style.opacity = DashFallTheme.OFF_OPACITY;
                lengthSec.Add(MakeCurveSliderRow("BLADE LENGTH (%)", "Stretches the skater blade along its length without changing thickness",
                    limits.BladeLengthMin, limits.BladeLengthMax,
                    () => _curveEdit.BladeLength, v => _curveEdit.BladeLength = v,
                    suffix: "%",
                    disabledReason: lengthOffReason));
            }
            else
            {
                var goalieSec = AddCfgSection(_actionsSection, "Goalie curve",
                    "Saved separately from skater curves. Goalie sticks have no tip curve and a 1.5 cm depth limit.");

                // An installed Curved Stick from before goalie sticks had their own curve keeps
                // none of these three values: the sliders moved, SAVE & APPLY sent nothing for
                // them, and they sprang back to 0.
                string goalieOffReason = CurvedStickBridge.SupportsGoalieCurve ? null : CURVE_NEEDS_NEWER_MOD;
                if (goalieOffReason != null) goalieSec[0].style.opacity = DashFallTheme.OFF_OPACITY;

                goalieSec.Add(MakeCurveSliderRow("GOALIE HEEL CURVE", "Goalie blade curve near the heel",
                    limits.HeelMin, limits.HeelMax,
                    () => _curveEdit.GoalieHeelCurve, v => _curveEdit.GoalieHeelCurve = v,
                    disabledReason: goalieOffReason));

                goalieSec.Add(MakeCurveSliderRow("GOALIE MIDDLE CURVE", "Goalie blade curve across the middle",
                    limits.MiddleMin, limits.MiddleMax,
                    () => _curveEdit.GoalieMiddleCurve, v => _curveEdit.GoalieMiddleCurve = v,
                    disabledReason: goalieOffReason));

                goalieSec.Add(MakeCurveSliderRow("GOALIE TOE CURVE", "Goalie blade curve toward the toe",
                    limits.ToeMin, limits.ToeMax,
                    () => _curveEdit.GoalieToeCurve, v => _curveEdit.GoalieToeCurve = v,
                    disabledReason: goalieOffReason));
            }

            RefreshCurveSchematicAndStatus();
        }

        // What a drawing shows, or what the server says about it, in words. It has room for two
        // lines whether it needs them or not.
        private static UITK.Label MakeStatusLines()
        {
            var lines = DashFallTheme.MakeText("", DashFallTheme.TextMuted);
            lines.style.minHeight = 44;
            lines.style.marginBottom = DashFallTheme.GAP;
            return lines;
        }

        private UITK.VisualElement MakeCurveSliderRow(
            string title,
            string description,
            int min,
            int max,
            Func<int> getter,
            Action<int> setter,
            string suffix = "",
            string disabledReason = null)
        {
            // Same treatment as a bind the server has switched off: the sunk row, and the reason
            // where the description would be.
            bool enabled = string.IsNullOrEmpty(disabledReason);
            var row = DashFallTheme.MakeRow(enabled);
            MarkSearchable(row, title);
            row.Add(DashFallTheme.MakeRowText(title, enabled ? description : disabledReason, enabled));

            int initial = Mathf.Clamp(getter(), min, max);

            var slider = new UITK.Slider(min, max) { value = initial };
            DashFallTheme.StyleSlider(slider);
            DashFallTheme.TakeShare(slider, 1f);

            var field = new UITK.TextField { value = initial + suffix };
            DashFallTheme.StyleValueField(field, 62f, enabled);

            // Says RESET, not "0". A bare "0" in a box directly beside a value field that also
            // reads "0" looked like a second value rather than a button.
            var zeroBtn = MakeRowButton("Reset", null, 64f);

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

            var controls = MakeSliderControls();
            controls.Add(slider);
            controls.Add(field);
            controls.Add(zeroBtn);
            DashFallTheme.SetOn(controls, enabled);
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
                    limitExceeded: eval.SkaterScaled,
                    hasLimit: CurvedStickBridge.SupportsCurveLimit);

                if (!string.IsNullOrEmpty(_curveStatusText))
                {
                    _curveStatusLabel.text = _curveStatusText;
                    _curveStatusLabel.style.color = DashFallTheme.TextMuted;
                }
                else if (eval.SkaterScaled)
                {
                    _curveStatusLabel.text =
                        $"Over the NHL 3/4\" limit. Will be scaled to {eval.Legal.HeelCurve} {eval.Legal.MiddleCurve} {eval.Legal.ToeCurve} {eval.Legal.TipCurve} on apply (dashed line = requested).";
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
                    limitExceeded: eval.GoalieScaled,
                    hasLimit: CurvedStickBridge.SupportsGoalieCurve);

                if (!string.IsNullOrEmpty(_curveStatusText))
                {
                    _curveStatusLabel.text = _curveStatusText;
                    _curveStatusLabel.style.color = DashFallTheme.TextMuted;
                }
                else if (eval.GoalieScaled)
                {
                    _curveStatusLabel.text =
                        $"Over the goalie 1.5 cm limit. Will be scaled to {eval.Legal.GoalieHeelCurve} {eval.Legal.GoalieMiddleCurve} {eval.Legal.GoalieToeCurve} on apply (dashed line = requested).";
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
            // Checked again here and not only at build: the tab is not rebuilt between a drag
            // and this click, and the server's switch can arrive in between.
            if (!CurveBladeLengthAllowed())
                _curveEdit.BladeLength = CurvedStickBridge.ReadCurrent().BladeLength;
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
                    ? "Press CONFIRM RESET to zero the goalie curve."
                    : (CurveBladeLengthAllowed()
                        ? "Press CONFIRM RESET to zero the skater curve and blade length."
                        : "Press CONFIRM RESET to zero the skater curve.");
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
                // A section the player cannot touch is not reset behind their back either.
                if (CurveBladeLengthAllowed())
                    _curveEdit.BladeLength = limits.BladeLengthMin;
            }
            else
            {
                _curveEdit.GoalieHeelCurve = 0;
                _curveEdit.GoalieMiddleCurve = 0;
                _curveEdit.GoalieToeCurve = 0;
            }

            _curveDirty = true;
            _curveStatusText = "Curve reset. Press SAVE & APPLY to apply.";
            RefreshActionsUI();
        }
    }

    /// <summary>
    /// /curveui in chat opens the F4 panel on the CURVE tab.
    ///
    /// Client_SendChatMessage is the local half of sending, before anything goes to the server,
    /// which is where Curved Stick reads its own commands too. Curved Stick takes every message
    /// starting with "/curve" as its /curve command, so left to it "/curveui" is read as
    /// "/curve ui", changes nothing, and is then sent to the server as an ordinary chat line.
    /// Returning false here is what keeps the command out of chat, the same way Curved Stick
    /// swallows the commands it does act on. Run first so the answer does not depend on the
    /// order the two mods were loaded in; if Curved Stick's handler still runs afterwards it
    /// finds no number in "ui" and does nothing.
    /// </summary>
    [HarmonyPatch(typeof(ChatManager), "Client_SendChatMessage")]
    public static class CurveUiChatCommandPatch
    {
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        public static bool Prefix(string content)
        {
            try
            {
                if (string.IsNullOrEmpty(content)) return true;
                string command = content.Trim().ToLowerInvariant();
                if (command != "/curveui" && !command.StartsWith("/curveui ")) return true;

                // No runner means no UI to open (a dedicated server): let the message through.
                return !DashFallClientRunner.RequestOpenCurveTab();
            }
            catch { return true; }
        }
    }
}