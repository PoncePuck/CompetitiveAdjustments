// DashFall.UI.Flex.cs - the FLEX tab inside CompetitiveAdjustments' F4 panel.
//
// The player's own stick flex: one rating, 55 (softest) to 115 (stiffest), 85 the standard
// stick. Laid out like the CURVE tab: SAVE & APPLY and a reset on top, a live schematic with
// a status line under it, then the slider. The rating is kept in the client config and told
// to the server, which decides what it does with it (CompTweaks.StickFlexPersonal and
// StickFlexPersonalRange); what the server answered is shown at the bottom of the tab. The
// rules are in StickFlexOwn.cs.

using System;
using UnityEngine;
using UnityEngine.UIElements;
using UITK = UnityEngine.UIElements;
using StickFlexOwn = CompetitivePuckTweaks.src.StickFlexOwn;

namespace DashFallMod.Client
{
    public partial class DashFallClientRunner
    {
        private bool _flexEditInitialized;
        private int _flexEdit = StickFlexOwn.StandardFlex;
        private bool _flexDirty;
        private string _flexStatusText = "";

        private FlexSchematicElement _flexSchematic;
        private UITK.Label _flexStatusLabel;
        private UITK.Label _flexServerLabel;

        // What the server line was last drawn from, so it is redrawn when the answer arrives
        // with the tab already open.
        private StickFlexOwn.ServerAnswer _flexShownAnswer;
        private bool _flexShownSilent;
        private bool _flexShownConnected;

        // Called from OpenDashFallPanel so each session starts from the saved rating, and asks
        // the server again: its settings may have changed since it last answered.
        private void ResetFlexTabSessionState()
        {
            _flexEditInitialized = false;
            _flexDirty = false;
            _flexStatusText = "";
            StickFlexOwn.ClientResend();
        }

        // Polled from Update.
        private void TickFlexTab()
        {
            var clientConfig = DashFallConfigLoader.ClientConfig;
            if (clientConfig != null) StickFlexOwn.ClientTick(clientConfig.StickFlex);

            if (!IsDashFallPanelOpen || _activeTab != ActiveTab.Flex || _flexServerLabel == null) return;

            var answer = StickFlexOwn.Answered;
            bool silent = StickFlexOwn.ServerSilent;
            bool connected = FlexConnected();
            if (answer.Known == _flexShownAnswer.Known && answer.InUse == _flexShownAnswer.InUse
                && Mathf.Approximately(answer.Range, _flexShownAnswer.Range) && answer.Flex == _flexShownAnswer.Flex
                && silent == _flexShownSilent && connected == _flexShownConnected)
                return;

            RefreshFlexSchematicAndStatus();
        }

        private static bool FlexConnected()
        {
            var nm = Unity.Netcode.NetworkManager.Singleton;
            return nm != null && (nm.IsServer || nm.IsConnectedClient);
        }

        private void BuildFlexUI()
        {
            _flexSchematic = null;
            _flexStatusLabel = null;
            _flexServerLabel = null;

            var clientConfig = DashFallConfigLoader.ClientConfig;
            if (clientConfig == null)
            {
                _actionsSection.Add(DashFallTheme.MakeNote(
                    "The client config could not be loaded, so the stick flex cannot be changed here.",
                    DashFallTheme.TextDim));
                return;
            }

            if (!_flexEditInitialized)
            {
                _flexEdit = StickFlexOwn.ClampFlex(clientConfig.StickFlex);
                _flexEditInitialized = true;
            }

            // Top action bar, as on the CURVE tab.
            var actionRow = new UITK.VisualElement();
            actionRow.style.flexDirection = UITK.FlexDirection.Row;
            actionRow.style.marginBottom = 12;

            actionRow.Add(MakeServerEditorButton("Save & apply", OnFlexSaveApply, DashFallTheme.ButtonVariant.Primary));

            // One click: it only moves the slider back, and nothing is applied until SAVE & APPLY.
            var resetBtn = MakeServerEditorButton("Reset flex", OnFlexReset, DashFallTheme.ButtonVariant.Secondary);
            resetBtn.style.marginRight = 0;
            actionRow.Add(resetBtn);
            _actionsSection.Add(actionRow);

            // Not a cfg-section, so SEARCH leaves the schematic in view, as on the CURVE tab.
            var schematicCard = DashFallTheme.AddSection(_actionsSection, "Shaft schematic",
                "Side view of the shaft at a full load, next to the standard stick. "
                + "Drag the slider below, then press SAVE & APPLY.");

            _flexSchematic = new FlexSchematicElement();
            schematicCard.Add(_flexSchematic);

            // Two lines of room, always, so the rows below do not jump while the slider is dragged.
            _flexStatusLabel = DashFallTheme.MakeNote("", DashFallTheme.TextMuted);
            _flexStatusLabel.style.minHeight = 32;
            schematicCard.Add(_flexStatusLabel);

            var flexSec = AddCfgSection(_actionsSection, "Stick flex",
                "85 is the standard stick. Lower is softer, higher is stiffer.");
            flexSec.Add(MakeFlexSliderRow("FLEX",
                "Softer loads sooner and tops out lower. Stiffer needs more swing, slam or press and gives more"));

            var serverSec = DashFallTheme.AddSection(_actionsSection, "On this server");
            _flexServerLabel = DashFallTheme.MakeNote("", DashFallTheme.TextMuted);
            _flexServerLabel.style.minHeight = 32;
            serverSec.Add(_flexServerLabel);

            RefreshFlexSchematicAndStatus();
        }

        private UITK.VisualElement MakeFlexSliderRow(string title, string description)
        {
            var row = DashFallTheme.MakeRow(true);
            MarkSearchable(row, title);
            row.Add(DashFallTheme.MakeRowText(title, description));

            var controls = new UITK.VisualElement();
            controls.style.flexDirection = UITK.FlexDirection.Row;
            controls.style.alignItems = UITK.Align.Center;
            controls.style.flexShrink = 0;
            controls.style.width = 330;

            const int min = StickFlexOwn.MinFlex, max = StickFlexOwn.MaxFlex;
            int initial = Mathf.Clamp(_flexEdit, min, max);

            var slider = new UITK.Slider(min, max) { value = initial };
            slider.style.flexGrow = 1;
            slider.style.flexBasis = 0;
            DashFallTheme.StyleSlider(slider);

            var field = new UITK.TextField { value = initial.ToString() };
            DashFallTheme.StyleValueField(field, 62f, true);

            // Says RESET, not "85", for the reason the CURVE tab's says RESET and not "0".
            var resetBtn = new UITK.Button { text = "RESET" };
            DashFallTheme.StyleStepButton(resetBtn);
            resetBtn.style.width = 56;
            resetBtn.style.height = 28;
            resetBtn.style.fontSize = 10;
            resetBtn.style.letterSpacing = 1;
            resetBtn.style.marginLeft = 2;
            resetBtn.style.marginRight = 0;
            DashFallTheme.AddButtonFlash(resetBtn);

            bool syncing = false;

            void Commit(int val, bool writeSlider, bool writeField)
            {
                val = Mathf.Clamp(val, min, max);
                _flexEdit = val;

                syncing = true;
                if (writeSlider) slider.SetValueWithoutNotify(val);
                if (writeField) field.SetValueWithoutNotify(val.ToString());
                syncing = false;

                _flexDirty = true;
                _flexStatusText = "";
                RefreshFlexSchematicAndStatus();
            }

            slider.RegisterValueChangedCallback(evt =>
            {
                if (syncing) return;
                int snapped = Mathf.RoundToInt(evt.newValue);
                if (snapped == _flexEdit) return;
                Commit(snapped, writeSlider: false, writeField: true);
            });

            field.RegisterCallback<FocusOutEvent>(_ =>
            {
                if (syncing) return;
                if (!int.TryParse((field.value ?? "").Trim(), out int parsed))
                {
                    field.SetValueWithoutNotify(_flexEdit.ToString());
                    return;
                }
                Commit(parsed, writeSlider: true, writeField: true);
            });

            resetBtn.clicked += () => Commit(StickFlexOwn.StandardFlex, writeSlider: true, writeField: true);

            controls.Add(slider);
            controls.Add(field);
            controls.Add(resetBtn);
            row.Add(controls);

            return row;
        }

        private static string FlexPercent(float share)
        {
            return Mathf.RoundToInt(Mathf.Abs(share) * 100f) + "%";
        }

        private void RefreshFlexSchematicAndStatus()
        {
            if (_flexSchematic == null || _flexStatusLabel == null || _flexServerLabel == null) return;

            _flexSchematic.UpdateFlex(_flexEdit);

            var answer = StickFlexOwn.Answered;
            bool silent = StickFlexOwn.ServerSilent;
            bool connected = FlexConnected();
            _flexShownAnswer = answer;
            _flexShownSilent = silent;
            _flexShownConnected = connected;

            // What this rating does, on the scale the server uses if it has said, and on the
            // default one otherwise.
            bool shotsKnown = connected && answer.Known;
            bool shotsUsed = !shotsKnown || (answer.InUse && answer.Range > 0f);
            float range = shotsKnown ? answer.Range : 0.25f;
            float stiffness = StickFlexOwn.StiffnessFor(_flexEdit, range);
            float look = StickFlexOwn.LookFor(_flexEdit);

            if (!string.IsNullOrEmpty(_flexStatusText))
            {
                _flexStatusLabel.text = _flexStatusText;
            }
            else
            {
                string what;
                if (_flexEdit == StickFlexOwn.StandardFlex)
                    what = "Flex 85: the standard stick.";
                else if (_flexEdit < StickFlexOwn.StandardFlex)
                    what = "Flex " + _flexEdit + ": the shaft bows " + FlexPercent(look - 1f) + " further."
                         + (shotsUsed ? " It loads with " + FlexPercent(1f - stiffness) + " less swing, slam or press, and a full load gives "
                                        + FlexPercent(1f - stiffness) + " less extra speed." : "");
                else
                    what = "Flex " + _flexEdit + ": the shaft bows " + FlexPercent(1f - look) + " less."
                         + (shotsUsed ? " It needs " + FlexPercent(stiffness - 1f) + " more swing, slam or press to load, and a full load gives "
                                        + FlexPercent(stiffness - 1f) + " more extra speed." : "");

                _flexStatusLabel.text = what + (_flexDirty ? "  ·  Unsaved (press SAVE & APPLY)" : "");
            }

            string server;
            if (!connected)
                server = "Not on a server. Your flex is saved and is sent when you join one.";
            else if (answer.Known && answer.InUse && answer.Range > 0f)
                server = "This server uses each player's flex for shots (the softest and stiffest sticks differ from the standard one by "
                       + FlexPercent(answer.Range) + ") and for how far the shaft bows. It has your flex as " + answer.Flex + ".";
            else if (answer.Known && answer.InUse)
                server = "This server uses each player's flex for how far the shaft bows only. Shots are the same for every flex. "
                       + "It has your flex as " + answer.Flex + ".";
            else if (answer.Known)
                server = "Stick flex is off on this server, or it gives everyone the standard stick. Your flex changes nothing here.";
            else if (silent)
                server = "This server did not answer. It does not have this version of the mod, so everyone plays the standard stick.";
            else
                server = "Asking the server...";
            _flexServerLabel.text = server;
        }

        private void OnFlexSaveApply()
        {
            var clientConfig = DashFallConfigLoader.ClientConfig;
            if (clientConfig == null) return;

            _flexEdit = StickFlexOwn.ClampFlex(_flexEdit);
            clientConfig.StickFlex = _flexEdit;
            DashFallConfigLoader.SaveClientConfigSoon(clientConfig);
            StickFlexOwn.ClientResend();

            _flexDirty = false;
            _flexStatusText = FlexConnected()
                ? "Flex " + _flexEdit + " saved and sent to the server."
                : "Flex " + _flexEdit + " saved.";
            RefreshActionsUI();
        }

        private void OnFlexReset()
        {
            _flexEdit = StickFlexOwn.StandardFlex;
            _flexDirty = true;
            _flexStatusText = "Flex reset to 85. Press SAVE & APPLY to apply.";
            RefreshActionsUI();
        }
    }
}
