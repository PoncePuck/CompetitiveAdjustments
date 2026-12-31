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
//   - The ESC-menu page for rebinding the three keys. The binds are stored with the
//     other client keybinds (PonceKeybinds.Skater.json) instead.
//   - The crossover rhythm boost.
//   - Its own version handshake (CompSkate_Ping / Pong). The client learns the section
//     is on from the PPKB/Features sync every other feature already uses.
//   - The skater dash block and the tackle threshold overrides. Dash_Prefix_Patch
//     already swallows every skater dash, and the tackle values belong to CompTweaks.

using System;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using CompetitiveSkatingMod;

public sealed class CompetitiveSkatingGameMod
{
    private Harmony _harmony;

    public bool OnEnable()
    {
        try
        {
            _harmony = new Harmony("net.poncepuck.competitiveskating");
            HarmonyPatchHelper.PatchNamespaces(_harmony, "CompetitiveSkatingMod");

            BodyContacts.Enable();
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
        _harmony?.UnpatchSelf();
        _harmony = null;
        BodyContacts.Disable();
        SkatingMovement.Clear();
        return true;
    }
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
                // Polled, not asked on every physics tick: the plugin can load after this
                // one does, so it is rechecked every few seconds rather than once at enable.
                float now = Time.realtimeSinceStartup;
                if (now - _legacyCheckedAt < LegacyRecheckSeconds) return _legacyActive;
                _legacyCheckedAt = now;

                try { _legacyActive = LegacyPatchesSkatingMethods(); }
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

        // The game methods this section patches; the standalone plugin it was ported from
        // patches the same ones, which is the double-apply this check guards against.
        private static System.Reflection.MethodBase[] _skatingTargets;
        private static bool _skatingTargetsResolved;

        /// <summary>
        /// Whether the legacy plugin owns a patch on any of this section's target methods.
        /// Harmony.HasAnyPatches(id) walks every patched method in the game and reads each
        /// one's patch info, which gets slow with other mods loaded. GetPatchInfo on four
        /// known methods is a dictionary lookup.
        ///
        /// If any of the four cannot be found (a game update renamed it), the lookup can no
        /// longer be trusted to see the plugin, so the slow check is used instead. It is
        /// only polled every few seconds.
        /// </summary>
        private static bool LegacyPatchesSkatingMethods()
        {
            if (_skatingTargets == null)
            {
                _skatingTargets = new System.Reflection.MethodBase[]
                {
                    AccessTools.Method(typeof(PlayerInput), "UpdateInputs"),
                    AccessTools.Method(typeof(PlayerBodyV2), "FixedUpdate"),
                    AccessTools.Method(typeof(PlayerBodyV2), "OnCollisionEnter"),
                    AccessTools.Method(typeof(PlayerBodyV2), "OnDestroy"),
                };
                _skatingTargetsResolved = System.Array.TrueForAll(_skatingTargets, m => m != null);
            }
            if (!_skatingTargetsResolved) return Harmony.HasAnyPatches(LegacyHarmonyId);
            foreach (var m in _skatingTargets)
            {
                var info = Harmony.GetPatchInfo(m);
                if (info != null && info.Owners.Contains(LegacyHarmonyId)) return true;
            }
            return false;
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
