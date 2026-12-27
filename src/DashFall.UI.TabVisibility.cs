// DashFall.UI.TabVisibility.cs - which of the F4 panel's tabs are there at all.
//
// Two tabs are about something that may not be there:
//
//   CURVE  is the Curved Stick mod's own settings. Without that mod loaded there is nothing
//          to set, so the tab is not in the strip. "Loaded" is asked of the mod itself: its
//          type is looked for among the loaded assemblies and its live config is read
//          (CurvedStickBridge.IsAvailable). The Workshop is not asked, so a copy built
//          and loaded by hand counts, and a subscription that is not loaded does not.
//
//   FLEX   is the player's own stick flex, which only a server uses. On a server it is in
//          the strip once that server has said players' own flex is in use there
//          (EnableStickFlex and StickFlexPersonal, see StickFlexOwn), so not on a server
//          with either off, and not on one without this mod, which never says. With no
//          server at all, in the menus, nothing has switched it off: the tab is there and
//          the rating can be set ahead of joining.
//
// Kept apart from the code that builds the strip: this only shows and hides the two
// buttons that code made, each frame the panel is open, and moves off a tab that has just
// gone. A server's settings can change while the panel is open, so a server that has
// answered is asked again every few seconds for as long as it is.

using System;
using UnityEngine;
using UITK = UnityEngine.UIElements;
using StickFlexOwn = CompetitivePuckTweaks.src.StickFlexOwn;

namespace DashFallMod.Client
{
    public partial class DashFallClientRunner
    {
        // Looking for Curved Stick walks every loaded assembly until it is found.
        private const float CURVE_LOOK_SECONDS = 1f;
        private const float FLEX_ASK_SECONDS = 3f;

        private UITK.Button _tabsShownOn;
        private bool _curveTabShown = true;
        private bool _flexTabShown = true;
        private bool _tabsPanelWasOpen;
        private bool _curveStickLoaded;
        private float _nextCurveLook;
        private float _nextFlexAsk;

        private static bool FlexTabWanted()
        {
            if (!FlexConnected()) return true;
            return StickFlexOwn.ServerUsesOwnFlex;
        }

        // Polled from Update, after anything that opens the panel or picks its tab.
        private void TickTabVisibility()
        {
            if (!IsDashFallPanelOpen || _curveTabBtn == null || _flexTabBtn == null)
            {
                _tabsPanelWasOpen = false;
                return;
            }

            float now = Time.unscaledTime;
            bool opened = !_tabsPanelWasOpen;
            _tabsPanelWasOpen = true;

            if (opened || now >= _nextCurveLook)
            {
                _nextCurveLook = now + CURVE_LOOK_SECONDS;
                try { _curveStickLoaded = CurvedStickBridge.IsAvailable; }
                catch (Exception) { _curveStickLoaded = false; }
            }

            // Opening the panel has just asked (ResetFlexTabSessionState).
            if (opened) _nextFlexAsk = now + FLEX_ASK_SECONDS;
            else if (now >= _nextFlexAsk)
            {
                _nextFlexAsk = now + FLEX_ASK_SECONDS;
                StickFlexOwn.ClientAskAgain();
            }

            bool curve = _curveStickLoaded;
            bool flex = FlexTabWanted();

            // The buttons are made anew with the panel, so the one last set is remembered too.
            if (!ReferenceEquals(_tabsShownOn, _curveTabBtn) || curve != _curveTabShown || flex != _flexTabShown)
            {
                _tabsShownOn = _curveTabBtn;
                _curveTabShown = curve;
                _flexTabShown = flex;
                _curveTabBtn.style.display = curve ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
                _flexTabBtn.style.display = flex ? UITK.DisplayStyle.Flex : UITK.DisplayStyle.None;
            }

            // A tab that is not in the strip is not one to be on. Not while a key is being
            // bound: switching rebuilds the rows, the BIND button that is waiting among them.
            bool onMissing = (_activeTab == ActiveTab.Curve && !curve) || (_activeTab == ActiveTab.Flex && !flex);
            if (onMissing && !_isCapturing) SwitchToTab(ActiveTab.Skater);
        }
    }
}
