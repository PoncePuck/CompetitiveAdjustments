// File: CompetitiveSkatingGameMod.cs
// Entry point for the CompetitiveSkating section: lateral skating and carve.
//
// Ported from the standalone CompetitiveSkating plugin, whose author is no longer
// maintaining it. Layout mirrors the DashFall section:
//   CompetitiveSkating.Config.cs        the "CompetitiveSkating" block of the server config
//   CompetitiveSkating.Input.cs         client: left / right / carve keys -> the game's inputs
//   CompetitiveSkating.Movement.cs      server: the skating model (PlayerBody.FixedUpdate)
//   CompetitiveSkating.BodyContacts.cs  server: softened body hits and rear bumps
//   CompetitiveSkating.Separation.cs    server: first-mover burst and pressure escape
//
// What the original had that this does not:
//   - The ESC-menu page for rebinding the three keys. The binds are plain defaults in
//     SkatingBinds until they get a home in the shared keybind settings.
//   - The crossover rhythm boost.
//   - Its own version handshake (CompSkate_Ping / Pong). The client learns the section
//     is on from the PPKB/Features sync every other feature already uses.
//   - The skater dash block and the tackle threshold overrides. Dash_Prefix_Patch
//     already swallows every skater dash, and the tackle values belong to CompTweaks.

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using CompetitiveSkatingMod;

public sealed class CompetitiveSkatingGameMod
{
    private Harmony _harmony;
    private bool _listeningForDevices;

    public bool OnEnable()
    {
        try
        {
            _harmony = new Harmony("net.poncepuck.competitiveskating");
            HarmonyPatchHelper.PatchNamespaces(_harmony, "CompetitiveSkatingMod");

            BodyContacts.Enable();

            bool isHeadless = Application.isBatchMode ||
                              SystemInfo.graphicsDeviceType == UnityEngine.Rendering.GraphicsDeviceType.Null;
            if (!isHeadless)
            {
                InputSystem.onDeviceChange += OnDeviceChange;
                _listeningForDevices = true;
            }
            return true;
        }
        catch (Exception ex)
        {
            Debug.LogError($"[COMPADJUST] CompetitiveSkating failed to enable: {ex}");
            return false;
        }
    }

    public bool OnDisable()
    {
        if (_listeningForDevices)
        {
            InputSystem.onDeviceChange -= OnDeviceChange;
            _listeningForDevices = false;
        }
        _harmony?.UnpatchSelf();
        _harmony = null;
        BodyContacts.Disable();
        SkatingMovement.Clear();
        return true;
    }

    // A keyboard or mouse that was unplugged and came back is a new control object, so
    // the resolved binds have to be looked up again.
    private static void OnDeviceChange(InputDevice device, InputDeviceChange change) => SkatingBinds.Invalidate();
}

namespace CompetitiveSkatingMod
{
    /// <summary>Whether the section is live, for the server half and the client half.</summary>
    internal static class Skating
    {
        internal static CompetitiveAdjustments.CompetitiveSkatingConfig Cfg =>
            CompetitiveAdjustments.ConfigManager.CompetitiveSkating;

        // The plugin this was ported from. If a server (or client) still has it
        // installed, both copies would patch the same methods and every push would be
        // applied twice, so this section stands down and leaves the old one in charge.
        private const string LegacyHarmonyId = "com.pak.puck.competitiveskating";
        private const float LegacyRecheckSeconds = 5f;
        private static bool _legacyActive;
        private static bool _legacyWarned;
        private static float _legacyCheckedAt = float.NegativeInfinity;

        internal static bool LegacyPluginActive
        {
            get
            {
                // HasAnyPatches walks every patched method, so it is polled, not asked
                // on every physics tick. The plugin can load after this one does, which
                // is why it is polled at all rather than checked once at enable.
                float now = Time.realtimeSinceStartup;
                if (now - _legacyCheckedAt < LegacyRecheckSeconds) return _legacyActive;
                _legacyCheckedAt = now;

                try { _legacyActive = Harmony.HasAnyPatches(LegacyHarmonyId); }
                catch { _legacyActive = false; }

                if (_legacyActive && !_legacyWarned)
                {
                    _legacyWarned = true;
                    CompetitiveAdjustments.ConfigManager.LogWarning(
                        "The standalone CompetitiveSkating plugin is also loaded. The built-in CompetitiveSkating " +
                        "section stays off while it is, so skating is not applied twice. Remove the old plugin to " +
                        "use the built-in one.");
                }
                return _legacyActive;
            }
        }

        /// <summary>True on a server (or host) that should run the skating model.</summary>
        internal static bool ServerActive =>
            CompetitiveAdjustments.ConfigManager.CompetitiveSkatingEnabled && !LegacyPluginActive;

        /// <summary>
        /// True when the local player's keys should drive lateral skating and carve.
        ///
        /// A host asks its own config. A client asks what the server it is on right now
        /// said: HasSyncedTweaks is what makes that "right now", because it is cleared
        /// on disconnect while the last received feature flags are not. Without it a
        /// client that left a skating server would keep sending lateral input to the
        /// next server it joined.
        /// </summary>
        internal static bool ClientActive
        {
            get
            {
                if (LegacyPluginActive) return false;

                var nm = NetworkManager.Singleton;
                if (nm == null) return false;
                if (nm.IsServer) return CompetitiveAdjustments.ConfigManager.CompetitiveSkatingEnabled;

                return DashFallMod.GoalNetTweaks.HasSyncedTweaks
                    && PoncePuck.Keybinds.ServerBridge.HasReceivedFeatures
                    && PoncePuck.Keybinds.ServerBridge.ReceivedFeatures.CompetitiveSkatingEnabled;
            }
        }
    }
}
